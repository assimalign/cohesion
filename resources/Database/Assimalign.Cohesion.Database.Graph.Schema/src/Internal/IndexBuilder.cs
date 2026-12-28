using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Internal;

[DebuggerDisplay("IndexBuilder")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class IndexBuilder
{
    internal IndexBuilder(ElementBuilder element, string name)
    {
        Element = element;
        Command = new GqlSchemaCommand
        {
            Kind = GqlSchemaObjectKind.Index,
            Name = name,
            Relationship = element.Relationship,
            Variable = element.Relationship ? "r" : "n"
        };
    }

    internal ElementBuilder Element { get; }
    internal GqlSchemaCommand Command { get; private set; }

    private string Describe(string format) => string.Format(CultureInfo.CurrentCulture, format, Command.Name, Element.Description);

    private void ValidateProperty(string property, string parameter)
    {
        if (!string.IsNullOrWhiteSpace(property)) { return; }
        string message = Describe(ErrorMessages.IndexPropertyRequired);
        if (property is null) { throw new ArgumentNullException(parameter, message); }
        throw new ArgumentException(message, parameter);
    }

    internal void Single(GqlIndexMethod method, string property, int? dimension = null, string? similarity = null)
    {
        ValidateProperty(property, nameof(property));
        if (!CanSetKind()) { return; }
        Command = Command with
        {
            Method = method,
            Definition = Element.Name,
            Property = property,
            Dimension = dimension,
            Similarity = similarity
        };
    }

    internal void Vector(string property, int dimension, GraphVectorSimilarity similarity)
    {
        if (dimension < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(dimension), dimension, Describe(ErrorMessages.VectorDimensionInvalid));
        }
        if (!Enum.IsDefined(similarity))
        {
            throw new ArgumentOutOfRangeException(nameof(similarity), similarity, Describe(ErrorMessages.VectorSimilarityInvalid));
        }
        Single(GqlIndexMethod.Vector, property, dimension, similarity == GraphVectorSimilarity.Cosine ? "cosine" : "euclidean");
    }

    internal void FullText(string analyzer, string[] properties)
    {
        if (string.IsNullOrWhiteSpace(analyzer))
        {
            string message = Describe(ErrorMessages.FullTextAnalyzerRequired);
            if (analyzer is null) { throw new ArgumentNullException(nameof(analyzer), message); }
            throw new ArgumentException(message, nameof(analyzer));
        }
        if (properties is null || properties.Length == 0)
        {
            string message = Describe(ErrorMessages.FullTextPropertiesRequired);
            if (properties is null) { throw new ArgumentNullException(nameof(properties), message); }
            throw new ArgumentException(message, nameof(properties));
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (string property in properties)
        {
            ValidateProperty(property, nameof(properties));
            if (!names.Add(property))
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateFullTextProperty,
                    Command.Name, Element.Description, property), nameof(properties));
            }
        }
        if (!CanSetKind()) { return; }
        Command = Command with
        {
            Method = GqlIndexMethod.FullText,
            FullText = new GqlFullTextIndex([Element.Name], Array.AsReadOnly<string>([.. properties]), analyzer)
        };
    }

    private bool CanSetKind()
    {
        if (Element.Schema is not { } schema) { return false; }
        if (Command.Method is null) { return true; }
        schema.Error(Describe(ErrorMessages.MultipleIndexKinds));
        return false;
    }

    internal void Validate(List<string> errors)
    {
        if (Command.Method is not { } method)
        {
            errors.Add(Describe(ErrorMessages.MissingIndexKind));
            return;
        }
        foreach (string name in Command.FullText?.Properties ?? [Command.Property!])
        {
            var property = Element.FindProperty(name);
            if (property is null)
            {
                errors.Add(string.Format(CultureInfo.CurrentCulture, ErrorMessages.UndeclaredIndexProperty,
                    Command.Name, Element.Description, name));
            }
            else if (property.Type is { } type && !Supports(method, type))
            {
                errors.Add(string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexPropertyTypeMismatch,
                    method.ToString().ToUpperInvariant(), Command.Name, Element.Description, name, type.ToString().ToUpperInvariant()));
            }
        }
    }

    private static bool Supports(GqlIndexMethod method, GqlSchemaPropertyType type) => method switch
    {
        GqlIndexMethod.Exact => type is not (GqlSchemaPropertyType.Point or GqlSchemaPropertyType.Vector),
        GqlIndexMethod.Text or GqlIndexMethod.FullText => type == GqlSchemaPropertyType.String,
        GqlIndexMethod.Point => type == GqlSchemaPropertyType.Point,
        GqlIndexMethod.Vector => type == GqlSchemaPropertyType.Vector,
        _ => false
    };

    private sealed class DebugView
    {
        public DebugView(IndexBuilder value) { }
    }
}
