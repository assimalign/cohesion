using System;
using System.Collections.Generic;
using System.Linq.Expressions;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Is what a part of an expression means in SQL.
/// </summary>
internal abstract record SqlNode;

/// <summary>
/// Is a value that is known before the query is sent. It becomes a parameter once the type of the other side is known.
/// </summary>
internal sealed record SqlConstant(object? Value, Type Type) : SqlNode;

/// <summary>
/// Is an entity.
/// </summary>
internal sealed record SqlEntity(EntitySource Source) : SqlNode;

/// <summary>
/// Is a value object with several columns.
/// </summary>
internal sealed record SqlValueObject(EntitySource Source, string Path) : SqlNode;

/// <summary>
/// Is a collection of related entities.
/// </summary>
/// <param name="Owner">The expression for the entity that has it.</param>
/// <param name="Source">The entity that has it.</param>
/// <param name="Link">The relationship.</param>
internal sealed record SqlCollection(Expression Owner, EntitySource Source, EntityLink Link) : SqlNode
{
    /// <summary>
    /// Gets the parameter for an item, which all filters and the selector share.
    /// </summary>
    public ParameterExpression Item { get; } = Expression.Parameter(Link.Target.Accessor.Type, "item");

    public IReadOnlyList<Expression> Filters { get; init; } = [];

    public Expression? Selector { get; init; }
}

/// <summary>
/// Is one value.
/// </summary>
internal sealed record SqlValue(string Text, ValueMapping Mapping) : SqlNode
{
    public bool CanBeNull { get; init; }

    /// <summary>
    /// Gets whether this is a comparison or a combination of them. C# counts it as false when SQL does not know the result.
    /// </summary>
    public bool IsCondition { get; init; }

    /// <summary>
    /// Gets whether the text needs parentheses next to an operator.
    /// </summary>
    public bool IsOperation { get; init; }

    /// <summary>
    /// Gets whether the text needs parentheses next to <c>AND</c> as well.
    /// </summary>
    public bool IsCombination { get; init; }

    /// <summary>
    /// Gets the column and the list when this is a condition that finds a column's value in a list.
    /// </summary>
    public (string Column, string List)? Search { get; init; }

    public string Operand => IsOperation ? $"({Text})" : Text;

    public string Term => IsCombination ? $"({Text})" : Text;
}
