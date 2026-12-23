using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Schema.Internal;

[DebuggerDisplay("ElementBuilder")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ElementBuilder
{
    internal const string DefaultAnalyzer = "simple";

    private readonly string _name;
    private readonly bool _relationship;
    private readonly OrderedDictionary<string, GqlGraphPropertyType> _properties = new(StringComparer.Ordinal);
    private GraphSchemaBuilder? _schema;

    internal ElementBuilder(GraphSchemaBuilder schema, string name, bool relationship)
    {
        _schema = schema;
        _name = name;
        _relationship = relationship;
    }

    internal IReadOnlyList<GqlGraphPropertyType> Finish()
    {
        _schema = null;
        return Array.AsReadOnly(_properties.Values.ToArray());
    }

    internal void Property(LambdaExpression selector, bool required)
    {
        var member = Select(selector);
        Declare(member.Member.Name, member.Type, required);
    }

    private void Declare(string name, Type type, bool required)
    {
        if (_schema is null) { return; }
        if (_properties.TryGetValue(name, out var property))
        {
            if (required && !property.Required) { _properties[name] = property with { Required = true }; }
            return;
        }

        var underlying = Nullable.GetUnderlyingType(type);
        var scalar = PropertyType(underlying ?? type);
        if (scalar is null)
        {
            _schema.Error(string.Format(CultureInfo.CurrentCulture,
                _relationship ? ErrorMessages.UnsupportedEdgeProperty : ErrorMessages.UnsupportedNodeProperty,
                name, _name, DisplayName(type)));
        }
        _properties.Add(name, new(name, scalar.GetValueOrDefault(), required || type.IsValueType && underlying is null));
    }

    internal void Index(LambdaExpression selector, GqlIndexMethod method, int? dimension = null, string? similarity = null)
    {
        var member = Select(selector);
        string key = member.Member.Name;
        string suffix = method == GqlIndexMethod.Exact ? "" : "_" + method;
        Declare(key, member.Type, required: false);
        _schema?.AddIndex(new GqlSchemaCommand
        {
            Kind = GqlSchemaObjectKind.Index,
            Method = method,
            Name = _name + "_" + key + suffix,
            Definition = _name,
            Relationship = _relationship,
            Variable = _relationship ? "r" : "n",
            Property = key,
            Dimension = dimension,
            Similarity = similarity
        });
    }

    internal void VectorIndex(LambdaExpression selector, int dimension, GraphVectorSimilarity similarity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dimension, 1);
        if (!Enum.IsDefined(similarity)) { throw new ArgumentOutOfRangeException(nameof(similarity)); }
        Index(selector, GqlIndexMethod.Vector, dimension, similarity == GraphVectorSimilarity.Cosine ? "cosine" : "euclidean");
    }

    internal void FullTextIndex(string analyzer, LambdaExpression[] selectors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(analyzer);
        ArgumentNullException.ThrowIfNull(selectors);
        if (selectors.Length == 0) { throw new ArgumentException(ErrorMessages.FullTextPropertiesRequired, nameof(selectors)); }
        var keys = new List<string>(selectors.Length);
        foreach (var selector in selectors)
        {
            string key = Select(selector, nameof(selectors)).Member.Name;
            if (keys.Contains(key))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateFullTextProperty, key), nameof(selectors));
            }
            keys.Add(key);
        }
        foreach (string key in keys) { Declare(key, typeof(string), required: false); }
        _schema?.AddIndex(new GqlSchemaCommand
        {
            Kind = GqlSchemaObjectKind.Index,
            Method = GqlIndexMethod.FullText,
            Name = _name + "_" + string.Join('_', keys) + "_FullText",
            Relationship = _relationship,
            Variable = _relationship ? "r" : "n",
            FullText = new GqlFullTextIndex([_name], keys.AsReadOnly(), analyzer)
        });
    }

    private static MemberExpression Select(LambdaExpression selector, string parameter = "selector")
    {
        ArgumentNullException.ThrowIfNull(selector, parameter);
        Expression body = selector.Body;
        // A value type is boxed to satisfy the object selector. A conversion to
        // another property type would describe an expression rather than the member.
        if (body is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } box && box.Type == typeof(object))
        {
            body = box.Operand;
        }
        if (body is not MemberExpression member || member.Expression != selector.Parameters[0])
        {
            throw new ArgumentException(ErrorMessages.DirectMemberRequired, parameter);
        }
        return member;
    }

    // TypeCode maps an enum to its underlying integer type.
    private static GqlSchemaPropertyType? PropertyType(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.Boolean => GqlSchemaPropertyType.Boolean,
        TypeCode.SByte => GqlSchemaPropertyType.Int8,
        TypeCode.Byte or TypeCode.Int16 => GqlSchemaPropertyType.Int16,
        TypeCode.UInt16 or TypeCode.Int32 => GqlSchemaPropertyType.Int32,
        TypeCode.UInt32 or TypeCode.Int64 => GqlSchemaPropertyType.Int64,
        TypeCode.UInt64 or TypeCode.Decimal => GqlSchemaPropertyType.Decimal,
        TypeCode.Single => GqlSchemaPropertyType.Float32,
        TypeCode.Double => GqlSchemaPropertyType.Float64,
        TypeCode.String => GqlSchemaPropertyType.String,
        _ when type == typeof(GraphPoint) => GqlSchemaPropertyType.Point,
        _ when type == typeof(DatabaseVector) => GqlSchemaPropertyType.Vector,
        _ => null
    };

    private static string DisplayName(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } value) { return DisplayName(value) + "?"; }
        if (type.IsArray) { return DisplayName(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]"; }
        if (!type.IsGenericType) { return type.Name; }
        return type.Name.Split('`')[0] + "<" + string.Join(", ", type.GetGenericArguments().Select(DisplayName)) + ">";
    }

    private sealed class DebugView
    {
        public DebugView(ElementBuilder value) { }
    }
}
