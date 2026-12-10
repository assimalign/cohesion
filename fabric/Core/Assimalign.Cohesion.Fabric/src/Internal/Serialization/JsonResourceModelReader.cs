using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text.Json;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

/// <summary>
/// Traverses a JSON value as tokens and tracks which document fields were consumed.
/// </summary>
internal sealed class JsonResourceModelReader : ResourceModelReader
{
    internal static readonly JsonDocumentOptions DocumentOptions = new() { AllowDuplicateProperties = false };

    private readonly JsonElement _element;
    private readonly string _path;
    private readonly JsonDocument? _document;
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);
    private Dictionary<string, JsonResourceModelReader>? _properties;
    private List<JsonResourceModelReader>? _items;
    private IEnumerator<Token>? _tokens;
    private JsonResourceModelReader? _subtree;
    private Token _token;
    private bool _skipped;

    internal JsonResourceModelReader(JsonElement element, string path, JsonDocument? document = null)
    {
        _element = element;
        _path = path;
        _document = document;
        _token = new Token(ToTokenType(element.ValueKind), this);
    }

    internal static ResourceModelReader Create(Stream stream)
    {
        var document = JsonDocument.Parse(stream, DocumentOptions);
        return new JsonResourceModelReader(document.RootElement, "$", document);
    }

    public override ResourceModelTokenType TokenType => _token.Kind;

    public override bool IsNull => TokenType == ResourceModelTokenType.Null;

    public override bool Read()
    {
        if (TokenType == ResourceModelTokenType.None)
        {
            return false;
        }
        if (_tokens is null)
        {
            _tokens = Tokens().GetEnumerator();
            _tokens.MoveNext();
        }
        if (_tokens.MoveNext())
        {
            _token = _tokens.Current;
            return true;
        }
        _token = default;
        return false;
    }

    public override string ReadPropertyName()
    {
        if (TokenType != ResourceModelTokenType.PropertyName || _token.Name is not { } name)
        {
            throw KindInvalid("a property name");
        }
        _token.Node!._read.Add(name);
        return name;
    }

    public override ResourceModelReader ReadSubtree()
    {
        RequireValue();
        var node = _token.Node!;
        if (ReferenceEquals(node, this))
        {
            node = _subtree ??= new JsonResourceModelReader(_element, _path);
        }
        FinishContainer();
        return node;
    }

    public override void Skip()
    {
        if (TokenType == ResourceModelTokenType.PropertyName)
        {
            ReadPropertyName();
            Read();
        }
        RequireValue();
        _token.Node!._skipped = true;
        FinishContainer();
    }

    public override InvalidDataException UnexpectedProperty(string name)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelPropertyNotRead, name, CurrentPath));

    public override void RequireToken(ResourceModelTokenType tokenType)
    {
        if (TokenType != tokenType)
        {
            throw KindInvalid(tokenType switch
            {
                ResourceModelTokenType.StartObject => "an object",
                ResourceModelTokenType.StartArray => "an array",
                _ => tokenType.ToString(),
            });
        }
    }

    public override string ReadString()
        => TokenType == ResourceModelTokenType.String ? _token.Node!._element.GetString()! : throw KindInvalid("a string");

    public override bool ReadBoolean() => TokenType switch
    {
        ResourceModelTokenType.True => true,
        ResourceModelTokenType.False => false,
        _ => throw KindInvalid("a Boolean"),
    };

    public override long ReadInt64()
        => TokenType == ResourceModelTokenType.Number && _token.Node!._element.TryGetInt64(out var integer)
            ? integer : throw KindInvalid("an integer");

    public override double ReadDouble()
        => TokenType == ResourceModelTokenType.Number && _token.Node!._element.TryGetDouble(out var number)
            ? number : throw KindInvalid("a number");

    public override bool TryReadProperty(string name, [NotNullWhen(true)] out ResourceModelReader? value)
    {
        ArgumentNullException.ThrowIfNull(name);
        var node = RequireObject();
        if (!node._element.TryGetProperty(name, out var element))
        {
            value = null;
            return false;
        }
        node._read.Add(name);
        value = node.GetProperty(name, element);
        return true;
    }

    public override IEnumerable<ResourceModelReader> ReadArray()
        => TokenType == ResourceModelTokenType.StartArray ? _token.Node!.GetItems() : throw KindInvalid("an array");

    public override IEnumerable<KeyValuePair<string, ResourceModelReader>> ReadProperties()
        => EnumerateProperties(RequireObject());

    private static IEnumerable<KeyValuePair<string, ResourceModelReader>> EnumerateProperties(JsonResourceModelReader node)
    {
        foreach (var property in node._element.EnumerateObject())
        {
            node._read.Add(property.Name);
            yield return new(property.Name, node.GetProperty(property.Name, property.Value));
        }
    }

    public override bool TryReadReference([NotNullWhen(true)] out ResourceOutputReference? reference)
    {
        reference = null;
        if (TokenType != ResourceModelTokenType.StartObject || !_token.Node!._element.TryGetProperty(JsonResourceModelWriter.RefField, out _))
        {
            return false;
        }

        string? address = null;
        string? output = null;
        while (Read() && TokenType != ResourceModelTokenType.EndObject)
        {
            var name = ReadPropertyName();
            Read();
            switch (name)
            {
                case JsonResourceModelWriter.RefField:
                    address = IsNull ? null : ReadString();
                    break;
                case JsonResourceModelWriter.OutputField:
                    output = IsNull ? null : ReadString();
                    break;
                default:
                    throw UnexpectedProperty(name);
            }
        }

        try
        {
            reference = ResourceOutputAddress.Parse(address ?? string.Empty, output ?? string.Empty);
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelReferenceInvalid,
                CurrentPath, exception.Message), exception);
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
        if (_skipped)
        {
            return;
        }
        if (_subtree is not null)
        {
            _subtree.Verify();
            return;
        }
        if (_element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in _element.EnumerateObject())
            {
                if (!_read.Contains(property.Name))
                {
                    throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.ModelPropertyNotRead, property.Name, _path));
                }
                if (_properties?.TryGetValue(property.Name, out var child) == true)
                {
                    child.Verify();
                }
            }
        }
        if (_items is not null)
        {
            foreach (var item in _items)
            {
                item.Verify();
            }
        }
    }

    public override void Dispose()
    {
        _tokens?.Dispose();
        _subtree?.Dispose();
        _document?.Dispose();
    }

    private IEnumerable<Token> Tokens()
    {
        var start = ToTokenType(_element.ValueKind);
        yield return new Token(start, this);
        if (start == ResourceModelTokenType.StartObject)
        {
            foreach (var property in _element.EnumerateObject())
            {
                yield return new Token(ResourceModelTokenType.PropertyName, this, property.Name);
                foreach (var token in GetProperty(property.Name, property.Value).Tokens())
                {
                    yield return token;
                }
            }
            yield return new Token(ResourceModelTokenType.EndObject, this);
        }
        else if (start == ResourceModelTokenType.StartArray)
        {
            foreach (var item in GetItems())
            {
                foreach (var token in item.Tokens())
                {
                    yield return token;
                }
            }
            yield return new Token(ResourceModelTokenType.EndArray, this);
        }
    }

    private void FinishContainer()
    {
        var node = _token.Node;
        var end = TokenType switch
        {
            ResourceModelTokenType.StartObject => ResourceModelTokenType.EndObject,
            ResourceModelTokenType.StartArray => ResourceModelTokenType.EndArray,
            _ => ResourceModelTokenType.None,
        };
        if (end != ResourceModelTokenType.None)
        {
            while (Read() && (TokenType != end || !ReferenceEquals(_token.Node, node)))
            {
            }
        }
    }

    private JsonResourceModelReader RequireObject()
        => TokenType == ResourceModelTokenType.StartObject ? _token.Node! : throw KindInvalid("an object");

    private void RequireValue()
    {
        if (TokenType is ResourceModelTokenType.None or ResourceModelTokenType.PropertyName
            or ResourceModelTokenType.EndObject or ResourceModelTokenType.EndArray)
        {
            throw KindInvalid("a value");
        }
    }

    private List<JsonResourceModelReader> GetItems()
    {
        if (_items is not null)
        {
            return _items;
        }
        _items = new List<JsonResourceModelReader>(_element.GetArrayLength());
        foreach (var item in _element.EnumerateArray())
        {
            _items.Add(new JsonResourceModelReader(item, string.Create(CultureInfo.InvariantCulture, $"{_path}[{_items.Count}]")));
        }
        return _items;
    }

    private JsonResourceModelReader GetProperty(string name, JsonElement element)
    {
        _properties ??= new Dictionary<string, JsonResourceModelReader>(StringComparer.Ordinal);
        if (!_properties.TryGetValue(name, out var child))
        {
            child = new JsonResourceModelReader(element, _path + "." + name);
            _properties.Add(name, child);
        }
        return child;
    }

    private string CurrentPath => _token.Node?._path ?? _path;

    private InvalidDataException KindInvalid(string kind)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ModelValueKindInvalid, CurrentPath, kind));

    private static ResourceModelTokenType ToTokenType(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Object => ResourceModelTokenType.StartObject,
        JsonValueKind.Array => ResourceModelTokenType.StartArray,
        JsonValueKind.String => ResourceModelTokenType.String,
        JsonValueKind.Number => ResourceModelTokenType.Number,
        JsonValueKind.True => ResourceModelTokenType.True,
        JsonValueKind.False => ResourceModelTokenType.False,
        JsonValueKind.Null => ResourceModelTokenType.Null,
        _ => ResourceModelTokenType.None,
    };

    private readonly record struct Token(ResourceModelTokenType Kind, JsonResourceModelReader? Node, string? Name = null);
}
