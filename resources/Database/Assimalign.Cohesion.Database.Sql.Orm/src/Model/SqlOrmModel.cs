using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Describes how SQL tables store the entities of a context.
/// </summary>
public sealed class SqlOrmModel : IOrmModel
{
    internal SqlOrmModel(IOrmModel declaration)
    {
        var entities = declaration.Entities.ToDictionary(entity => entity, entity => new SqlOrmEntityType(this, entity));
        var navigations = declaration.Relationships.SelectMany(relationship => new[] { relationship, relationship.Inverse })
            .ToDictionary(navigation => navigation, navigation => new SqlOrmNavigation(navigation, entities[navigation.Source], entities[navigation.Target]));
        foreach (var (declared, entity) in entities)
        {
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
    public IReadOnlyList<SqlOrmEntityType> Entities { get; }

    /// <inheritdoc cref="IOrmModel.Relationships" />
    public IReadOnlyList<SqlOrmNavigation> Relationships { get; }

    /// <summary>
    /// Gets each table once. The table of an entity comes before its split tables, and the join tables are at the end.
    /// </summary>
    public IReadOnlyList<SqlOrmTable> Tables { get; internal set; } = [];

    IReadOnlyList<IOrmEntityType> IOrmModel.Entities => Entities;

    IReadOnlyList<IOrmEntityNavigation> IOrmModel.Relationships => Relationships;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    internal IReadOnlyDictionary<Type, EntityMap> Maps { get; set; } = ReadOnlyDictionary<Type, EntityMap>.Empty;

    /// <inheritdoc />
    public override string ToString() => string.Join(Environment.NewLine, Tables);
}
