using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Reads and writes the wire value for a writable property of a declared patch contract.
/// </summary>
public sealed class ResourcePatchProperty
{
    private readonly string _name;
    private readonly PropertyInfo _property;
    private Func<ResourceAddress, JsonElement, object?>? _read;
    private Action<Utf8JsonWriter, object>? _write;

    internal ResourcePatchProperty(string name, PropertyInfo property, bool allowsNull)
        => (_name, _property, AllowsNull) = (name, property, allowsNull);

    /// <summary>
    /// Gets the type accepted by the declared setter.
    /// </summary>
    public Type ValueType => _property.PropertyType;

    /// <summary>
    /// Gets whether an explicit null may clear the property.
    /// </summary>
    public bool AllowsNull { get; }

    /// <summary>
    /// Reads the value at the current position of a document reader.
    /// </summary>
    public object? ReadValue(ResourceAddress address, JsonElement reader)
    {
        if (reader.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (_read is not null)
        {
            return _read(address, reader);
        }

        var type = Nullable.GetUnderlyingType(ValueType) ?? ValueType;
        if (ResourcePatchJsonContext.Default.GetTypeInfo(type) is { } contract)
        {
            return reader.Deserialize(contract);
        }
        if (type.IsEnum)
        {
            var name = reader.GetString() ?? string.Empty;
            if (name.Length > 0 && char.IsAsciiLetter(name[0]) && Enum.TryParse(type, name, out var value) && Enum.IsDefined(type, value))
            {
                return value;
            }
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ResourcePatchEnumInvalid, _name, name));
        }
        throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourcePatchCodecMissing, _name));
    }

    /// <summary>
    /// Writes one property value to the document writer.
    /// </summary>
    public void WriteValue(object? value, Utf8JsonWriter writer)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        if (_write is not null)
        {
            _write(writer, value);
            return;
        }

        switch (value)
        {
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                break;
            case ulong number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case sbyte or byte or short or ushort or int or uint or long:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case float or double:
                writer.WriteNumberValue(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                break;
            case ResourceId id:
                writer.WriteStringValue(id.Value);
                break;
            case Enum enumeration:
                writer.WriteStringValue(enumeration.ToString());
                break;
            default:
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ResourcePatchCodecMissing, _name), nameof(value));
        }
    }

    internal void SetCodec(Func<ResourceAddress, JsonElement, object?> read, Action<Utf8JsonWriter, object> write)
        => (_read, _write) = (read, write);

    internal void SetValue(ResourceProperties properties, object? value)
    {
        try
        {
            _property.SetValue(properties, value);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Throw(exception.InnerException);
        }
    }
}
