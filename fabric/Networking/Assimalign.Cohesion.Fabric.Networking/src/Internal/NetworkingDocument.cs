using System;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Fabric.Networking.Internal;
using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Networking;

// Reads the values the networking resources share in a resource model document. Every failure is an
// InvalidDataException that names the field.
internal static class NetworkingDocument
{
    internal const string ResourceField = "resource";
    internal const string ApplicationField = "application";

    internal static ResourceId ReadId(ResourceModelReader reader, string name, ResourceAddress address, string? path = null)
        => ReadOptionalId(reader, name, address, path) ?? throw Required(path ?? name, address);

    internal static ResourceId? ReadOptionalId(ResourceModelReader reader, string name, ResourceAddress address, string? path = null)
    {
        var text = reader.ReadString(name);
        if (text is null)
        {
            return null;
        }
        try
        {
            return text;
        }
        catch (FormatException exception)
        {
            throw Invalid(path ?? name, address, exception.Message, exception);
        }
    }

    internal static NetworkingGatewayReference<TGateway>? ReadGateway<TGateway>(ResourceModelReader reader, string name, ResourceAddress address)
        where TGateway : Resource
    {
        if (!reader.TryReadProperty(name, out var value) || value.IsNull)
        {
            return null;
        }
        var id = ReadId(value, ResourceField, address, $"{name}.{ResourceField}");
        var application = value.ReadString(ApplicationField);
        if (application is null)
        {
            return new NetworkingGatewayReference<TGateway>(id);
        }
        var parts = application.Split('/');
        if (parts.Length != 4 || parts[0] != "tenants" || parts[2] != "applications")
        {
            throw Invalid($"{name}.{ApplicationField}", address, application);
        }
        try
        {
            return new NetworkingGatewayReference<TGateway>(id, new ApplicationId(new TenantId(parts[1]), parts[3]));
        }
        catch (FormatException exception)
        {
            throw Invalid($"{name}.{ApplicationField}", address, exception.Message, exception);
        }
    }

    internal static void WriteGateway<TGateway>(ResourceModelWriter writer, string name, NetworkingGatewayReference<TGateway>? gateway)
        where TGateway : Resource
    {
        if (gateway is null)
        {
            return;
        }
        writer.WriteStartObject(name);
        writer.WriteString(ResourceField, gateway.Id.Value);
        writer.WriteString(ApplicationField, gateway.Application?.Value);
        writer.WriteEndObject();
    }

    internal static TEnum? ReadEnum<TEnum>(ResourceModelReader reader, string name, ResourceAddress address)
        where TEnum : struct, Enum
    {
        var value = reader.ReadString(name);
        if (value is null)
        {
            return null;
        }
        if (value.Length == 0 || !char.IsAsciiLetter(value[0]) ||
            !Enum.TryParse<TEnum>(value, ignoreCase: false, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw Invalid(name, address, value);
        }
        return parsed;
    }

    internal static ResourceValue<string>? ReadHost(ResourceModelReader reader, string name)
        => reader.ReadValue(name, static value => value.ReadString());

    internal static void WriteHost(ResourceModelWriter writer, string name, ResourceValue<string>? host)
        => writer.WriteValue(name, host, static (target, value) => target.WriteString(value));

    internal static InvalidDataException Required(string name, ResourceAddress address)
        => new(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.PropertyRequired, name, address.Resource));

    internal static InvalidDataException Invalid(string name, ResourceAddress address, string detail, Exception? inner = null)
        => new(string.Format(CultureInfo.CurrentCulture, NetworkingErrorMessages.PropertyInvalid, name, address.Resource, detail), inner);
}
