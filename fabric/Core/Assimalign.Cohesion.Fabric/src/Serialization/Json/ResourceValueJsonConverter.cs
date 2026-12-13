using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Assimalign.Cohesion.Fabric.Serialization.Json;

using Assimalign.Cohesion.Fabric.Internal;

/// <summary>
/// Converts a literal value or a named resource output using the configured JSON contract for the literal type.
/// </summary>
public sealed class ResourceValueJsonConverter<T> : JsonConverter<ResourceValue<T>> where T : notnull
{
    /// <inheritdoc />
    public override ResourceValue<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("$ref", out var address))
        {
            var literal = value.Deserialize((JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
            return new ResourceValue<T>.Literal(literal ?? throw ResourceJsonFields.Invalid("value"));
        }

        var parts = ResourceJsonFields.String(address, "$ref").Split('/');
        var output = ResourceJsonFields.String(ResourceJsonFields.Required(value, "output"), "output");
        if (parts.Length != 9 || parts[0] != "tenants" || parts[2] != "applications" ||
            parts[4] != "providers" || parts[7] != "resources" || string.IsNullOrWhiteSpace(output))
        {
            throw ResourceJsonFields.Invalid("$ref");
        }
        foreach (var field in value.EnumerateObject())
        {
            if (!field.NameEquals("$ref") && !field.NameEquals("output"))
            {
                throw ResourceJsonFields.Invalid(field.Name);
            }
        }
        try
        {
            var id = new ResourceId(parts[8], new ResourceCategory(parts[5], parts[6]));
            return new ResourceValue<T>.Output(new ResourceOutputReference(parts[1], parts[3], id, output));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new JsonException("$ref", exception);
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ResourceValue<T> value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case ResourceValue<T>.Literal literal:
                JsonSerializer.Serialize(writer, literal.Value, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
                break;
            case ResourceValue<T>.Output { Reference: var reference }:
                var application = new ApplicationId(new TenantId(reference.Tenant), reference.Application);
                writer.WriteStartObject();
                writer.WriteString("$ref", new ResourceAddress(application, reference.Resource).Value);
                writer.WriteString("output", reference.OutputName);
                writer.WriteEndObject();
                break;
        }
    }
}
