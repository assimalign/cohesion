using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Describes how document collections store the entities of a context.
/// </summary>
public sealed class DocumentOrmModel : IOrmModel
{
    internal DocumentOrmModel(IOrmModel declaration)
    {
        var entities = declaration.Entities.ToDictionary(entity => entity, entity => new DocumentOrmEntityType(this, entity));
        var navigations = declaration.Relationships.SelectMany(relationship => new[] { relationship, relationship.Inverse })
            .ToDictionary(navigation => navigation, navigation => new DocumentOrmNavigation(navigation, entities[navigation.Source], entities[navigation.Target]));
        foreach (var (declared, entity) in entities)
        {
            entity.BaseType = declared.BaseType is { } parent ? entities[parent] : null;
            entity.Key = [.. declared.Key.Select(part => part is IOrmEntityNavigation reference ? navigations[reference] : part)];
            entity.Navigations = [.. declared.Navigations.Select(navigation => navigations[navigation])];
        }

        foreach (var (declared, navigation) in navigations)
        {
            navigation.Inverse = navigations[declared.Inverse];
        }

        Types = [.. declaration.Types.Select(type => type is IOrmEntityType entity ? entities[entity] : type)];
        Entities = [.. declaration.Entities.Select(entity => entities[entity])];
        Relationships = [.. declaration.Relationships.Select(relationship => navigations[relationship])];
    }

    /// <inheritdoc />
    public IReadOnlyList<IOrmType> Types { get; }

    /// <inheritdoc cref="IOrmModel.Entities" />
    public IReadOnlyList<DocumentOrmEntityType> Entities { get; }

    /// <inheritdoc cref="IOrmModel.Relationships" />
    public IReadOnlyList<DocumentOrmNavigation> Relationships { get; }

    /// <summary>
    /// Gets each collection once, in the order of its first entity.
    /// </summary>
    public IReadOnlyList<DocumentOrmCollection> Collections { get; internal set; } = [];

    IReadOnlyList<IOrmEntityType> IOrmModel.Entities => Entities;

    IReadOnlyList<IOrmEntityNavigation> IOrmModel.Relationships => Relationships;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IReadOnlyDictionary<Type, EntityMap> Maps { get; set; } = ReadOnlyDictionary<Type, EntityMap>.Empty;

    /// <summary>
    /// Writes the fields and the key of each class on a line.
    /// </summary>
    /// <returns>The text.</returns>
    public override string ToString() => string.Join(Environment.NewLine, Entities.Select(Describe));

    private static string Describe(DocumentOrmEntityType entity)
    {
        var fields = entity.Fields.Select(field => field == entity.Discriminator ? $"{field.Name} = {entity.DiscriminatorValue}" : field.ToString());
        return $"{entity.Collection.Name} {{ {string.Join(", ", fields)} }} key ({string.Join(", ", entity.KeyFields.Select(field => field.Name))})";
    }
}
