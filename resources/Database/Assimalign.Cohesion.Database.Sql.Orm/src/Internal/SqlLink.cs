using System.Collections;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Describes how the rows of two entities find each other in one direction of a relationship.
/// </summary>
internal sealed class SqlLink
{
    private SqlLink(IOrmEntityNavigation navigation, int index, SqlEntityMap source, SqlEntityMap target)
    {
        Navigation = navigation;
        Index = navigation.IsShadow ? -1 : index;
        Source = source;
        Target = target;
    }

    public IOrmEntityNavigation Navigation { get; }

    /// <summary>
    /// Gets the index of the property, or -1 when the source has no property for this direction.
    /// </summary>
    public int Index { get; }

    public SqlEntityMap Source { get; }

    public SqlEntityMap Target { get; }

    /// <summary>
    /// Gets the values of the source that lead to the target: its foreign key, or its key.
    /// </summary>
    public IReadOnlyList<int> SourceSlots { get; private init; } = [];

    /// <summary>
    /// Gets the values of the target that lead to the source.
    /// </summary>
    public IReadOnlyList<int> TargetSlots { get; private init; } = [];

    /// <summary>
    /// Gets the table between both, or <see langword="null"/> when one of them has a foreign key.
    /// </summary>
    public SqlTable? Join { get; private init; }

    /// <summary>
    /// Gets the columns of the join table for <see cref="SourceSlots"/>.
    /// </summary>
    public IReadOnlyList<string> SourceColumns { get; private init; } = [];

    /// <summary>
    /// Gets the columns of the join table for <see cref="TargetSlots"/>.
    /// </summary>
    public IReadOnlyList<string> TargetColumns { get; private init; } = [];

    public bool IsCollection => Navigation.IsCollection;

    public bool IsOnSource => Navigation.IsOnDependent;

    public SqlLink Inverse => Target.Links.First(link => link.Navigation == Navigation.Inverse);

    public static SqlLink Create(IOrmEntityNavigation navigation, int index, SqlEntityMap source, SqlEntityMap target, IReadOnlyList<SqlTable> tables)
    {
        if (navigation.IsOnDependent)
        {
            return new SqlLink(navigation, index, source, target) { SourceSlots = [source.FindForeignKey(navigation)], TargetSlots = target.Key };
        }

        if (navigation.Inverse.IsOnDependent)
        {
            return new SqlLink(navigation, index, source, target) { SourceSlots = source.Key, TargetSlots = [target.FindForeignKey(navigation.Inverse)] };
        }

        SqlTable join = tables.First(table => table.Entity is null && table.ForeignKeys.Exists(key => key.Navigation == navigation));
        return new SqlLink(navigation, index, source, target)
        {
            SourceSlots = source.Key,
            TargetSlots = target.Key,
            Join = join,
            SourceColumns = [.. join.ForeignKeys.Where(key => key.Navigation == navigation.Inverse).Select(key => key.Column)],
            TargetColumns = [.. join.ForeignKeys.Where(key => key.Navigation == navigation).Select(key => key.Column)]
        };
    }

    /// <summary>
    /// Reads the related entities of an entity from its property.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The related entities, or <see langword="null"/> for a list that was not loaded.</returns>
    public object[]? GetItems(object entity) => Source.Accessor.GetNavigation(entity, Index) switch
    {
        null => IsCollection ? null : [],
        IEnumerable items when IsCollection => [.. items.OfType<object>()],
        var item => [item]
    };

    /// <summary>
    /// Puts the related entities of an entity into its property.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="items">The related entities.</param>
    public void SetItems(object entity, IReadOnlyList<object> items)
    {
        if (GetItems(entity)?.SequenceEqual(items, ReferenceEqualityComparer.Instance) is true)
        {
            return;
        }

        if (!IsCollection)
        {
            Source.Accessor.SetNavigation(entity, Index, items.FirstOrDefault());
            return;
        }

        // The application can hold on to its list, so the same one changes if it can.
        if (Source.Accessor.GetNavigation(entity, Index) is IList { IsReadOnly: false, IsFixedSize: false } list)
        {
            list.Clear();
        }
        else
        {
            list = Target.Accessor.CreateList();
            Source.Accessor.SetNavigation(entity, Index, list);
        }

        foreach (object item in items)
        {
            list.Add(item);
        }
    }

    public override string ToString() => $"{Source.Accessor.Type.Name}.{Navigation.Name}";
}
