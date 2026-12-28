using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Internal;

[DebuggerDisplay("ElementBuilder")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ElementBuilder
{
    private readonly OrderedDictionary<string, GraphPropertyBuilder> _properties = new(StringComparer.Ordinal);

    internal ElementBuilder(GraphSchemaBuilder schema, string name, bool relationship)
    {
        Schema = schema;
        Name = name;
        Relationship = relationship;
    }

    internal GraphSchemaBuilder? Schema { get; private set; }
    internal string Name { get; }
    internal bool Relationship { get; }
    internal string Description => string.Format(CultureInfo.CurrentCulture,
        Relationship ? ErrorMessages.EdgeDescription : ErrorMessages.NodeDescription, Name);

    internal GraphPropertyBuilder Property(string name)
    {
        ValidateName(name, index: false);
        var property = new GraphPropertyBuilder(this, name);
        if (Schema is null) { return property; }
        if (!_properties.TryAdd(name, property))
        {
            Schema.Error(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateProperty, name, Description));
        }
        Schema.Check(property.Validate);
        return property;
    }

    internal GraphPropertyBuilder? FindProperty(string name) => _properties.GetValueOrDefault(name);

    internal IndexBuilder Index(string name)
    {
        ValidateName(name, index: true);
        var index = new IndexBuilder(this, name);
        Schema?.AddIndex(index);
        return index;
    }

    private void ValidateName(string name, bool index)
    {
        if (!string.IsNullOrWhiteSpace(name)) { return; }
        string message = string.Format(CultureInfo.CurrentCulture,
            index ? ErrorMessages.IndexNameRequired : ErrorMessages.PropertyNameRequired, Description);
        if (name is null) { throw new ArgumentNullException(nameof(name), message); }
        throw new ArgumentException(message, nameof(name));
    }

    internal IReadOnlyList<GqlGraphPropertyType> Finish()
    {
        Schema = null;
        var properties = new List<GqlGraphPropertyType>(_properties.Count);
        foreach (var (name, property) in _properties)
        {
            if (property.Type is { } type) { properties.Add(new(name, type, property.Required)); }
        }
        return properties.AsReadOnly();
    }

    private sealed class DebugView
    {
        public DebugView(ElementBuilder value) { }
    }
}
