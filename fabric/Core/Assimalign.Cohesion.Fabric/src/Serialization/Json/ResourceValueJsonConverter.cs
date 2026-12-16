using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Assimalign.Cohesion.Fabric.Serialization.Json;

using Assimalign.Cohesion.Fabric.Internal;

/// <summary>
/// Converts a literal value using the configured JSON contract, or a named output at a tenant or application resource address.
/// </summary>
public sealed class ResourceValueJsonConverter<T> : JsonConverter<ResourceValue<T>> where T : notnull
{
    /// <inheritdoc />
    public override ResourceValue<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("$ref", out var reference))
        {
            var literal = value.Deserialize((JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
            return new ResourceValue<T>.Literal(literal ?? throw ResourceJsonFields.Invalid("value"));
        }

        var path = ResourceJsonFields.String(reference, "$ref");
        var output = ResourceJsonFields.String(ResourceJsonFields.Required(value, "output"), "output");
        if (!ResourceAddress.TryParse(path, out var address) || string.IsNullOrWhiteSpace(output))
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
        return new ResourceValue<T>.Output(new ResourceOutputReference(address, output));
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
                ArgumentException.ThrowIfNullOrWhiteSpace(reference.Address.Scope.GetPath(), nameof(reference));
                writer.WriteStartObject();
                writer.WriteString("$ref", reference.Address.Value);
                writer.WriteString("output", reference.OutputName);
                writer.WriteEndObject();
                break;
        }
    }
}
