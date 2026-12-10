using System;
using System.Text.Json;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Writes a resource model as JSON. An output reference is <c>{ "$ref": "&lt;resource address&gt;", "output": "&lt;name&gt;" }</c>.
/// </summary>
internal sealed class JsonResourceModelWriter : ResourceModelWriter
{
    internal const string RefField = "$ref";
    internal const string OutputField = "output";

    private readonly Utf8JsonWriter _writer;

    internal JsonResourceModelWriter(Utf8JsonWriter writer)
    {
        _writer = writer;
    }

    public override void WritePropertyName(string name) => _writer.WritePropertyName(name);

    public override void WriteString(string value) => _writer.WriteStringValue(value);

    public override void WriteBoolean(bool value) => _writer.WriteBooleanValue(value);

    public override void WriteNumber(long value) => _writer.WriteNumberValue(value);

    public override void WriteNumber(double value) => _writer.WriteNumberValue(value);

    public override void WriteNull() => _writer.WriteNullValue();

    public override void WriteStartObject() => _writer.WriteStartObject();

    public override void WriteEndObject() => _writer.WriteEndObject();

    public override void WriteStartArray() => _writer.WriteStartArray();

    public override void WriteEndArray() => _writer.WriteEndArray();

    public override void Dispose() => _writer.Dispose();

    public override void WriteReference(ResourceOutputReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        _writer.WriteStartObject();
        _writer.WriteString(RefField, ResourceOutputAddress.Format(reference));
        _writer.WriteString(OutputField, reference.OutputName);
        _writer.WriteEndObject();
    }
}
