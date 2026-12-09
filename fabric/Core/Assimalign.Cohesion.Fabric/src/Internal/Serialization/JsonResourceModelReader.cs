using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text.Json;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Reads one value of a JSON resource model. Each object records the properties read from it; the path of a value
/// is the JSON path from the document root, for example <c>$.resources[0].properties.cors</c>.
/// </summary>
internal sealed class JsonResourceModelReader : ResourceModelReader
{
    private readonly JsonElement _element;
    private readonly string _path;
    private HashSet<string>? _read;
    private List<JsonResourceModelReader>? _children;
    private Dictionary<string, JsonResourceModelReader>? _properties;

    internal JsonResourceModelReader(JsonElement element, string path)
    {
        _element = element;
        _path = path;
    }

    public override bool IsNull => _element.ValueKind == JsonValueKind.Null;

    public override string ReadString()
        => _element.ValueKind == JsonValueKind.String ? _element.GetString()! : throw KindInvalid("a string");

    public override bool ReadBoolean() => _element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw KindInvalid("a Boolean"),
    };

    public override long ReadInt64()
        => _element.ValueKind == JsonValueKind.Number && _element.TryGetInt64(out var value) ? value : throw KindInvalid("an integer");

    public override double ReadDouble()
        => _element.ValueKind == JsonValueKind.Number && _element.TryGetDouble(out var value) ? value : throw KindInvalid("a number");

    public override bool TryReadProperty(string name, [NotNullWhen(true)] out ResourceModelReader? value)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_element.ValueKind != JsonValueKind.Object)
        {
            throw KindInvalid("an object");
        }
        if (!_element.TryGetProperty(name, out var element))
        {
            value = null;
            return false;
        }
        (_read ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
        value = GetProperty(name, element);
        return true;
    }

    public override IEnumerable<ResourceModelReader> ReadItems()
    {
        if (_element.ValueKind != JsonValueKind.Array)
        {
            throw KindInvalid("an array");
        }
        var items = new List<ResourceModelReader>(_element.GetArrayLength());
        foreach (var item in _element.EnumerateArray())
        {
            items.Add(AddChild(item, string.Create(CultureInfo.InvariantCulture, $"{_path}[{items.Count}]")));
        }
        return items;
    }

    public override IEnumerable<KeyValuePair<string, ResourceModelReader>> ReadProperties()
    {
        if (_element.ValueKind != JsonValueKind.Object)
        {
            throw KindInvalid("an object");
        }
        var properties = new List<KeyValuePair<string, ResourceModelReader>>();
        foreach (var property in _element.EnumerateObject())
        {
            (_read ??= new HashSet<string>(StringComparer.Ordinal)).Add(property.Name);
            properties.Add(new(property.Name, GetProperty(property.Name, property.Value)));
        }
        return properties;
    }

    public override bool TryReadReference([NotNullWhen(true)] out ResourceOutputReference? reference)
    {
        reference = null;
        if (_element.ValueKind != JsonValueKind.Object || !_element.TryGetProperty(JsonResourceModelWriter.RefField, out _))
        {
            return false;
        }

        var address = ReadString(JsonResourceModelWriter.RefField) ?? string.Empty;
        var output = ReadString(JsonResourceModelWriter.OutputField) ?? string.Empty;
        try
        {
            reference = ResourceOutputAddress.Parse(address, output);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelReferenceInvalid, _path, exception.Message), exception);
        }
    }

    protected internal override void EnsureAllRead()
    {
        if (_element.ValueKind != JsonValueKind.Object)
        {
            throw KindInvalid("an object");
        }
        Verify();
    }

    internal void Verify()
    {
        if (_element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in _element.EnumerateObject())
            {
                if (_read is null || !_read.Contains(property.Name))
                {
                    throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelPropertyNotRead, property.Name, _path));
                }
            }
        }
        if (_children is not null)
        {
            foreach (var child in _children)
            {
                child.Verify();
            }
        }
    }

    // A property read twice, by name or by enumeration, gets the same reader, so what either read counts.
    private JsonResourceModelReader GetProperty(string name, JsonElement element)
    {
        if ((_properties ??= new Dictionary<string, JsonResourceModelReader>(StringComparer.Ordinal)).TryGetValue(name, out var child))
        {
            return child;
        }
        child = AddChild(element, _path + "." + name);
        _properties[name] = child;
        return child;
    }

    private JsonResourceModelReader AddChild(JsonElement element, string path)
    {
        var child = new JsonResourceModelReader(element, path);
        (_children ??= []).Add(child);
        return child;
    }

    private InvalidDataException KindInvalid(string kind)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelValueKindInvalid, _path, kind));
}
