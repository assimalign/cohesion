using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Configures structured patch values for a declared properties type.
/// </summary>
public sealed class ResourcePatchContract<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TProperties> : ResourcePatchContract
    where TProperties : ResourceProperties
{
    private bool _sealed;

    internal ResourcePatchContract() : base(typeof(TProperties))
    {
    }

    /// <summary>
    /// Configures the wire representation of one writable property.
    /// </summary>
    public ResourcePatchContract<TProperties> Value<TValue>(string name,
        Func<ResourceAddress, JsonElement, TValue> read, Action<Utf8JsonWriter, TValue> write)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(write);
        if (_sealed)
        {
            throw new InvalidOperationException(ErrorMessages.ResourcePatchContractSealed);
        }
        if (!TryGetProperty(name, out var property) || property.ValueType != typeof(TValue))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ResourcePatchCodecTypeMismatch, name, typeof(TValue).Name), nameof(name));
        }
        property.SetCodec((address, reader) => read(address, reader), (writer, value) => write(writer, (TValue)value));
        return this;
    }

    internal void Seal() => _sealed = true;
}
